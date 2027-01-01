using FireFly.Core.Models;
using FireFly.Core.Downloads;
using FireFly.Core.Parsing;
using FireFly.Core.Rules;
using FireFly.Core.Sources;
using FireFly.Core.Storage;

namespace FireFly.Core.Library;

/// <summary>宿主（Jellyfin / 以后的 Emby）需要提供的能力。</summary>
public interface IMediaHost
{
    LibraryPaths GetLibraryPaths();

    void RequestRefresh();

    /// <summary>库里对应条目的 id，不在库时为 null；详情页"已在库"按钮靠它跳过去。</summary>
    string? FindItemId(MediaQuery query);

    bool IsEpisodeIndexed(string path) => File.Exists(path);
}

/// <summary>按 Jellyfin / Emby / Plex 通用的命名规范生成落点。</summary>
public static class LibraryNamer
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars().Concat(new[] { ':', '/', '\\', '?', '*', '"', '<', '>', '|' }).Distinct().ToArray();

    public static string SafeName(string name)
    {
        var cleaned = new string(name.Select(c => Invalid.Contains(c) ? ' ' : c).ToArray());
        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "Unknown" : cleaned;
    }

    public static string FolderName(MediaQuery q) =>
        q.Year is int y ? $"{SafeName(q.Title)} ({y})" : SafeName(q.Title);

    /// <summary>电影：&lt;库&gt;/片名 (年份)/片名 (年份).ext</summary>
    public static string MovieTarget(string root, MediaQuery q, string sourceFile)
    {
        var folder = FolderName(q);
        return Path.Combine(root, folder, folder + Path.GetExtension(sourceFile).ToLowerInvariant());
    }

    /// <summary>剧集：&lt;库&gt;/剧名 (年份)/Season NN/剧名 SNNEMM.ext；认不出集号时保留原文件名。</summary>
    public static string EpisodeTarget(string root, MediaQuery q, string sourceFile)
    {
        var season = q.Season ?? 1;
        var dir = Path.Combine(root, FolderName(q), $"Season {season:00}");
        var episode = ReleaseParser.ParseEpisode(Path.GetFileNameWithoutExtension(sourceFile));
        var fileName = episode is int e
            ? $"{SafeName(q.Title)} S{season:00}E{e:00}{Path.GetExtension(sourceFile).ToLowerInvariant()}"
            : Path.GetFileName(sourceFile);
        return Path.Combine(dir, fileName);
    }
}

/// <summary>下载完成后：规范命名 → 移入媒体库（同盘是原子改名）→ 刷新库。</summary>
public sealed partial class Archiver
{
    private readonly IMediaHost _host;
    private readonly Func<RulesDocument> _rules;
    private readonly Func<string, string?> _checkMedia;
    private readonly JsonStore<TaskList>? _tasks;
    private readonly string? _archiveBackup;

    public Archiver(IMediaHost host, Func<RulesDocument> rules, Func<string, string?>? checkMedia = null,
        JsonStore<TaskList>? tasks = null, string? archiveBackup = null)
    {
        _host = host;
        _rules = rules;
        _tasks = tasks;
        _archiveBackup = archiveBackup;
        _checkMedia = checkMedia ?? (file => MediaProbe.Check("ffprobe", file));
    }

    private string? CheckEpisodes(MediaQuery query, IReadOnlyList<string> files, IReadOnlyDictionary<string, ManualFile>? expected)
    {
        var rules = _rules();
        var snapshots = files.Select(path => new FileInfo(path)).ToList();
        foreach (var file in snapshots)
        {
            var number = EpisodeBatch.Episode(file.Name, query);
            if (number is null) return "无法确认集号或季号";
            var label = EpisodeBatch.Label([number.Value]);
            if (!file.Exists || file.LinkTarget is not null || file.Length < rules.MinVideoBytes
                || MacThunderDownloader.IsWriting(file) || rules.Thunder.TempSuffixes.Any(s => File.Exists(file.FullName + s)))
            {
                return label + "缺失、仍在下载或大小不符";
            }
            if (expected is not null && _checkedFiles.TryGetValue(expected[file.FullName].Id, out var checkedAt)
                && DateTimeOffset.UtcNow - checkedAt < CheckLifetime) continue;
            var error = _checkMedia(file.FullName);
            if (error is not null) return label + error;
        }

        // 逐集检查期间可能有新写入，移动前再核对整批快照。
        foreach (var file in snapshots)
        {
            var current = new FileInfo(file.FullName);
            if (!current.Exists || current.Length != file.Length || current.LastWriteTimeUtc != file.LastWriteTimeUtc
                || MacThunderDownloader.IsWriting(current) || rules.Thunder.TempSuffixes.Any(s => File.Exists(current.FullName + s)))
            {
                return EpisodeBatch.Label([EpisodeBatch.Episode(file.Name, query)!.Value]) + "仍在写入";
            }
        }
        return null;
    }

    /// <param name="videoFiles">已经下载完成的视频文件绝对路径。</param>
    public IReadOnlyList<string> Archive(MediaQuery query, IReadOnlyList<string> videoFiles)
    {
        if (query.Kind == MediaKind.Series)
        {
            var result = ArchiveEpisodes(query, videoFiles);
            if (result.Error is not null) throw new InvalidOperationException(result.Error);
            return result.Paths;
        }
        var paths = _host.GetLibraryPaths();
        var root = paths.MovieRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException("没有配置电影库目录");
        }

        var rules = _rules();
        var moved = new List<string>();

        // 电影只取最大的那个视频（其余多为花絮/样片）。
        var sources = videoFiles.OrderByDescending(f => new FileInfo(f).Length).Take(1).ToList();

        foreach (var source in sources)
        {
            var target = Unique(LibraryNamer.MovieTarget(root, query, source));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(source, target);
            moved.Add(target);

            foreach (var sub in SidecarSubtitles(source, rules))
            {
                var subTarget = Unique(Path.ChangeExtension(target, null) + SubtitleSuffix(source, sub));
                File.Move(sub, subTarget);
                moved.Add(subTarget);
            }
        }

        _host.RequestRefresh();
        return moved;
    }

    /// <summary>
    /// 归档成功后删除本次下载在下载根目录下留下的发布目录。
    /// 只删除空目录。已确认归属的迅雷元数据可先移至插件备份区。
    /// </summary>
    public IReadOnlyList<string> CleanupSources(IReadOnlyList<string> videoFiles, string downloadRoot, DownloadTask? task = null)
    {
        if (string.IsNullOrWhiteSpace(downloadRoot))
        {
            return Array.Empty<string>();
        }

        var fullRoot = Path.GetFullPath(downloadRoot);
        var root = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (root.Length == 0)
        {
            root = fullRoot;
        }

        var dirs = videoFiles
            .Select(file => TopLevelDirectory(root, file))
            .Where(dir => dir is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var removed = new List<string>();
        foreach (var dir in dirs)
        {
            if (dir is null || !Directory.Exists(dir) || new DirectoryInfo(dir).LinkTarget is not null)
            {
                continue;
            }

            var entries = Directory.GetFileSystemEntries(dir);
            if (entries.Length > 0 && task is not null)
            {
                BackupThunderMetadata(task, dir, entries);
            }
            if (Directory.EnumerateFileSystemEntries(dir).Any())
            {
                continue;
            }

            Directory.Delete(dir);
            removed.Add(dir);
        }

        return removed;
    }

    private void BackupThunderMetadata(DownloadTask task, string dir, string[] entries)
    {
        var hash = InfoHash.Normalize(task.Release.InfoHash);
        if (_archiveBackup is null || hash is null || !Guid.TryParseExact(task.Id, "N", out _)) return;
        if (_tasks?.Read(list => list.Tasks.Any(t => t.Id != task.Id && t.IsActive
            && InfoHash.Normalize(t.Release.InfoHash) == hash)) == true) return;

        // 逐文件写入标记和其他附件一律留在原目录。种子必须与当前任务的哈希一致。
        if (entries.Length > 2 || entries.Any(path => !File.Exists(path) || new FileInfo(path).LinkTarget is not null)) return;
        var seeds = entries.Where(path => path.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)).ToList();
        if (seeds.Count != 1 || TorrentCache.TryRead(seeds[0], hash) is null) return;
        var marker = "." + hash + ".js";
        if (entries.Any(path => path != seeds[0] && !string.Equals(Path.GetFileName(path), marker, StringComparison.OrdinalIgnoreCase))) return;

        var backup = Path.Combine(_archiveBackup, task.Id, Path.GetFileName(dir));
        Directory.CreateDirectory(backup);
        foreach (var entry in entries)
        {
            File.Move(entry, Path.Combine(backup, Path.GetFileName(entry)));
        }
    }

    /// <summary>与视频同目录、同名前缀的字幕：movie.srt / movie.chs.ass。</summary>
    internal static IEnumerable<string> SidecarSubtitles(string video, RulesDocument rules)
    {
        var dir = Path.GetDirectoryName(video);
        if (dir is null || !Directory.Exists(dir))
        {
            return Array.Empty<string>();
        }

        var stem = Path.GetFileNameWithoutExtension(video);
        return Directory.EnumerateFiles(dir)
            .Where(f => rules.IsSubtitle(f) && Path.GetFileName(f).StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>保留字幕文件名里视频名之后的部分，例如 ".chs.ass"。</summary>
    internal static string SubtitleSuffix(string video, string subtitle)
    {
        var stem = Path.GetFileNameWithoutExtension(video);
        return Path.GetFileName(subtitle)[stem.Length..];
    }

    /// <summary>返回下载根目录下包含该文件的直接子目录；文件直接在根目录时返回 null。</summary>
    private static string? TopLevelDirectory(string root, string file)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(file));
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return null;
        }

        var segment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return string.IsNullOrEmpty(segment) || relative.Length == segment.Length ? null : Path.Combine(root, segment);
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} - {i}{ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }
}
