using System.Security.Cryptography;
using System.Text;
using FireFly.Core.Downloads;
using FireFly.Core.Models;
using FireFly.Core.Parsing;
using FireFly.Core.Sources;

namespace FireFly.Core.Library;

public sealed record ManualFile(string Id, int Season, int Episode, string Name, long Size, bool Conflict, string? Error);
public sealed record ManualListing(string Title, IReadOnlyList<ManualFile> Files, string? Error = null);

public sealed partial class Archiver
{
    private sealed record ManualPack(MediaQuery Query, IReadOnlyList<FileInfo> Videos, IReadOnlyList<int> Episodes,
        IReadOnlyList<string> Complete, bool Ambiguous, string? Error, DownloadTask? Task = null);

    private sealed record Candidate(ManualFile File, string Source, DownloadTask? Task);

    private static readonly TimeSpan CheckLifetime = TimeSpan.FromMinutes(30);
    private const int MaxCheckedFiles = 4096;
    private readonly Dictionary<string, DateTimeOffset> _checkedFiles = new();

    public ManualListing ListManual(MediaQuery query, string downloadDir, IReadOnlyList<DownloadTask> active,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(downloadDir)) return new(query.Title, [], "下载目录不可用");
        var root = _host.GetLibraryPaths().SeriesRoot;
        if (string.IsNullOrWhiteSpace(root)) return new(query.Title, [], "没有配置剧集库目录");
        var files = new List<ManualFile>();
        foreach (var candidate in ScanManual(query, downloadDir, root, active, allSeasons: true))
        {
            ct.ThrowIfCancellationRequested();
            var file = candidate.File;
            if (file.Error is null)
            {
                var error = _checkMedia(candidate.Source);
                var target = LibraryNamer.EpisodeTarget(root, query with { Season = file.Season }, candidate.Source);
                if (error is null && !Unchanged(candidate.Source, target, file)) error = "文件已变化，请重新选择";
                if (error is not null) file = file with { Error = error };
            }
            files.Add(file);
        }
        // 提交时仍按当前清单重新计算标识，只复用同一文件快照的检查结果。
        lock (_archiveGate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var file in files)
            {
                if (file.Error is null) _checkedFiles[file.Id] = now;
                else _checkedFiles.Remove(file.Id);
            }
            if (_checkedFiles.Count > MaxCheckedFiles)
            {
                var expired = _checkedFiles.OrderBy(p => p.Value).Take(_checkedFiles.Count - MaxCheckedFiles).ToList();
                foreach (var entry in expired) _checkedFiles.Remove(entry.Key);
            }
        }
        return new(query.Title, files);
    }

    public EpisodeArchiveResult ArchiveSelected(MediaQuery query, string downloadDir, IReadOnlyList<string> ids,
        IReadOnlyList<string> overwrite, IReadOnlyList<DownloadTask> active, Action<int> onProgress)
    {
        lock (_archiveGate)
        {
            if (!Directory.Exists(downloadDir)) return EpisodeArchiveResult.Wait("下载目录不可用");
            var root = _host.GetLibraryPaths().SeriesRoot;
            if (string.IsNullOrWhiteSpace(root)) return EpisodeArchiveResult.Wait("没有配置剧集库目录");
            var current = ScanManual(query, downloadDir, root, active, allSeasons: false).ToDictionary(c => c.File.Id);
            if (ids.Count == 0 || ids.Distinct().Count() != ids.Count || ids.Any(id => !current.ContainsKey(id)))
            {
                return EpisodeArchiveResult.Wait("文件已变化，请重新选择");
            }
            var selected = ids.Select(id => current[id]).ToList();
            if (selected.Any(c => c.File.Season != query.Season)) return EpisodeArchiveResult.Wait("请检查季号");
            var error = selected.Select(c => c.File.Error).FirstOrDefault(e => e is not null);
            if (error is not null) return EpisodeArchiveResult.Wait(error);
            if (!selected.Where(c => c.File.Conflict).Select(c => c.File.Id).ToHashSet().SetEquals(overwrite))
            {
                return EpisodeArchiveResult.Wait("请确认需要覆盖的文件");
            }
            var expected = selected.ToDictionary(c => c.Source, c => c.File);
            var downloading = selected.Where(c => c.Task is not null).ToDictionary(c => c.Source, c => c.Task!);
            return MoveEpisodes(query, selected.Select(c => c.Source).ToList(), null, null, expected, onProgress, downloading);
        }
    }

    private List<Candidate> ScanManual(MediaQuery query, string downloadDir, string root,
        IReadOnlyList<DownloadTask> active, bool allSeasons)
    {
        var result = new List<Candidate>();
        foreach (var pack in ReadPacks(query, downloadDir, root, active, allSeasons))
        {
            var completed = pack.Complete.ToHashSet();
            foreach (var video in pack.Videos)
            {
                if (EpisodeBatch.Episode(video.Name, pack.Query) is not int episode) continue;
                var error = pack.Error ?? (completed.Contains(video.FullName) ? null : "文件未下载完成");
                var target = LibraryNamer.EpisodeTarget(root, pack.Query, video.FullName);
                if (pack.Task?.ArchivedPaths.Contains(target) == true && completed.Contains(target)) error = "已归档";
                result.Add(new Candidate(Describe(video, target, pack.Query.Season!.Value, episode, error), video.FullName, pack.Task));
            }
        }
        return result.OrderBy(c => c.File.Season).ThenBy(c => c.File.Episode).ThenBy(c => c.File.Name).ToList();
    }

    // 客户端只提交文件标识，源路径和覆盖目标都从当前目录重新解析。
    private static ManualFile Describe(FileInfo source, string target, int season, int episode, string? error)
    {
        var existing = new FileInfo(target);
        if (existing.LinkTarget is not null || Directory.Exists(target) || source.FullName == existing.FullName)
            error = "目标路径不可用";
        var snapshot = $"{source.FullName}\0{source.Length}\0{source.LastWriteTimeUtc.Ticks}\0{target}\0"
            + (existing.Exists ? $"{existing.Length}:{existing.LastWriteTimeUtc.Ticks}" : "-");
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot)));
        return new(id, season, episode, source.Name, source.Length, existing.Exists, error);
    }

    private IEnumerable<ManualPack> ReadPacks(MediaQuery query, string downloadDir, string root,
        IReadOnlyList<DownloadTask> active, bool allSeasons)
    {
        var rules = _rules();
        foreach (var folder in Directory.EnumerateDirectories(downloadDir))
        {
            var name = Path.GetFileName(folder);
            if (!SearchService.NameMentions(name, query) || new DirectoryInfo(folder).LinkTarget is not null) continue;
            if (ReleaseParser.ParseYear(name) is int year && query.Year is int known && year != known) continue;
            var season = ReleaseParser.ParseSeason(name);
            if (!allSeasons && season is not null && season != query.Season) continue;
            var disk = MacThunderDownloader.ScanFiles(folder, default, true);
            var videos = disk.Where(f => rules.IsVideo(f.Name) && f.LinkTarget is null && f.Length >= rules.MinVideoBytes).ToList();
            var seasons = videos.Select(f => ReleaseParser.ParseSeason(f.Name)).OfType<int>().Distinct().ToList();
            season ??= seasons.Count == 1 ? seasons[0] : null;
            if (season is null && allSeasons) continue;
            if (season is < 1 or > 999 || !allSeasons && season is not null && season != query.Season) continue;
            var scoped = season is null || season == query.Season ? query : query with { Season = season, SeasonEpisodes = null };
            if (seasons.Count > 1 || seasons.Any(n => n != scoped.Season)) continue;
            yield return ReadPack(scoped, folder, disk, videos, root, active);
        }
    }

    private ManualPack ReadPack(MediaQuery query, string folder, List<FileInfo> disk, List<FileInfo> videos,
        string root, IReadOnlyList<DownloadTask> active)
    {
        ManualPack Blocked(string reason) => new(query, videos, [], [], false, reason);
        var name = Path.GetFileName(folder);
        var markers = Directory.EnumerateFiles(folder, ".*.js")
            .Select(p => InfoHash.Normalize(Path.GetFileNameWithoutExtension(p).TrimStart('.')))
            .OfType<string>().ToList();
        var seeds = Directory.EnumerateFiles(folder, "*.torrent").Take(2).ToList();
        if (markers.Count > 1 || seeds.Count > 1) return Blocked("目录中存在多个种子");
        if (seeds.Count != 1 || TorrentCache.TryRead(seeds[0], markers.SingleOrDefault()) is not { } seed)
        {
            return Blocked("缺少可核对的种子清单，保留原文件");
        }
        var tasks = active.Where(t => t.IsActive && InfoHash.Normalize(t.Release.InfoHash) == seed.InfoHash).Take(2).ToList();
        var task = tasks.FirstOrDefault();
        if (tasks.Count > 1 || task is not null && (task.State != TaskState.Downloading
            || task.Query.Kind != MediaKind.Series || task.Query.Season != query.Season))
        {
            return Blocked("此资源仍有下载任务");
        }
        var rules = _rules();
        var files = MacThunderDownloader.Videos(seed.Files, rules);
        var release = new Release { Name = name, Files = files };
        var episodes = files.Select(f => EpisodeBatch.Episode(f.Path, query)).ToList();
        if (episodes.Count == 0 || episodes.Any(n => n is null) || episodes.Distinct().Count() != episodes.Count)
        {
            return Blocked("无法确认集号、季号或文件归属");
        }
        var declared = ReleaseDisplay.Coverage(release with { Files = [] }, rules);
        var whole = ReleaseDisplay.DeclaredSeasonCount(name) is not null
            || name.Contains("整季", StringComparison.Ordinal) || name.Contains("全集", StringComparison.Ordinal)
            || (query.SeasonEpisodes is int count && episodes.Count == count && episodes.Min() == 1 && episodes.Max() == count);
        var progress = MacThunderDownloader.ProbeByFileList(files, disk, rules, folder, release, true, task);
        var present = progress.CompletedFiles.Select(path => EpisodeBatch.Episode(path, query)).ToHashSet();
        var indexed = files.Where(f => !present.Contains(EpisodeBatch.Episode(f.Path, query)))
            .Select(f => (Target: LibraryNamer.EpisodeTarget(root, query, f.Path), f.Size))
            .Where(f => _host.IsEpisodeIndexed(f.Target) && new FileInfo(f.Target).Length == f.Size)
            .ToList();
        if (indexed.Count > 0)
        {
            var paths = progress.CompletedFiles.Concat(indexed.Select(f => f.Target)).ToList();
            progress = progress with { CompletedFiles = paths, Complete = paths.Count == files.Count };
        }
        // 手动归档的目标由用户选择。整季声明用于识别范围，其他集缺失不影响已完成的文件。
        return new(query, videos, episodes.OfType<int>().ToList(), progress.CompletedFiles, !whole && declared.FullSeason, null, task);
    }

    public EpisodeArchiveResult ArchiveManual(MediaQuery query, string downloadDir, IReadOnlyList<int>? confirmed,
        IReadOnlyList<DownloadTask> active)
    {
        if (!Directory.Exists(downloadDir)) return EpisodeArchiveResult.Wait("下载目录不可用");
        lock (_archiveGate)
        {
            var candidates = new List<string>();
            var downloading = new Dictionary<string, DownloadTask>();
            var waiting = new List<int>();
            var root = _host.GetLibraryPaths().SeriesRoot;
            if (string.IsNullOrWhiteSpace(root)) return EpisodeArchiveResult.Wait("没有配置剧集库目录");
            foreach (var pack in ReadPacks(query, downloadDir, root, active, allSeasons: false))
            {
                if (pack.Error is not null) return EpisodeArchiveResult.Wait(pack.Error);
                var available = pack.Complete.Select(f => EpisodeBatch.Episode(f, query)!.Value).ToList();
                if (pack.Ambiguous && confirmed is null)
                {
                    return EpisodeArchiveResult.Wait("范围不明，请确认要归档的集数。已完整下载" + EpisodeBatch.Label(available), true);
                }
                var selected = confirmed ?? pack.Episodes;
                foreach (var file in pack.Complete.Where(file => selected.Contains(EpisodeBatch.Episode(file, query)!.Value)))
                {
                    candidates.Add(file);
                    if (pack.Task is not null && !pack.Task.ArchivedPaths.Contains(file)) downloading[file] = pack.Task;
                }
                waiting.AddRange(pack.Episodes.Except(available).Intersect(selected));
            }
            if (candidates.Count == 0 && waiting.Count > 0)
            {
                return EpisodeArchiveResult.Wait("等待" + EpisodeBatch.Label(waiting) + "下载完成");
            }
            return MoveEpisodes(query, candidates, null, null, null, null, downloading) with { Waiting = waiting };
        }
    }
}
