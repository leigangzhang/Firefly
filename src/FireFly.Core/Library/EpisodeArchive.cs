using FireFly.Core.Downloads;
using FireFly.Core.Models;

namespace FireFly.Core.Library;

public sealed record EpisodeArchiveResult(
    IReadOnlyList<int> Imported, IReadOnlyList<int> Skipped, IReadOnlyList<string> Paths,
    string? Error = null, bool NeedsConfirmation = false)
{
    public IReadOnlyList<int> Waiting { get; init; } = [];

    public static EpisodeArchiveResult Wait(string reason, bool confirm = false) =>
        new([], [], [], reason, confirm);
}

public sealed partial class Archiver
{
    private readonly object _archiveGate = new();

    public EpisodeArchiveResult ArchiveEpisodes(MediaQuery query, IReadOnlyList<string> files,
        Action<string>? onMove = null, Action? onStart = null) =>
        MoveEpisodes(query, files, onMove, onStart, null, null);

    private EpisodeArchiveResult MoveEpisodes(MediaQuery query, IReadOnlyList<string> files,
        Action<string>? onMove, Action? onStart, IReadOnlyDictionary<string, ManualFile>? expected, Action<int>? onProgress,
        IReadOnlyDictionary<string, DownloadTask>? downloading = null)
    {
        lock (_archiveGate)
        {
            var root = _host.GetLibraryPaths().SeriesRoot;
            if (string.IsNullOrWhiteSpace(root)) return EpisodeArchiveResult.Wait("没有配置剧集库目录");
            if (files.Count == 0) return EpisodeArchiveResult.Wait("没有匹配的剧集");
            var plan = files.Select(source => (Source: source, Target: LibraryNamer.EpisodeTarget(root, query, source),
                Number: EpisodeBatch.Episode(source, query))).ToList();
            if (plan.Any(item => item.Number is null) || plan.Select(item => item.Number).Distinct().Count() != plan.Count)
            {
                return EpisodeArchiveResult.Wait("集号不明确或有重复版本，需先确认归档范围");
            }
            var error = CheckEpisodes(query, files, expected);
            if (error is not null) return EpisodeArchiveResult.Wait(error);
            // ffprobe 可能耗时较长，整批校验完再确认目标没有被替换。
            if (expected is not null && plan.Any(item => !Unchanged(item.Source, item.Target, expected[item.Source])))
            {
                return EpisodeArchiveResult.Wait("文件已变化，请重新选择");
            }

            var imported = new List<int>();
            var skipped = new List<int>();
            var paths = new List<string>();
            var rules = _rules();
            foreach (var item in plan)
            {
                var number = item.Number!.Value;
                try
                {
                    var selection = expected?[item.Source];
                    var task = downloading?.GetValueOrDefault(item.Source);
                    if (selection is not null && !Unchanged(item.Source, item.Target, selection))
                    {
                        error = EpisodeBatch.Label([number]) + "文件已变化，请重新选择";
                        break;
                    }
                    if (selection is null && File.Exists(item.Target))
                    {
                        if (new FileInfo(item.Target).Length != new FileInfo(item.Source).Length || _checkMedia(item.Target) is not null)
                        {
                            error = EpisodeBatch.Label([number]) + "目标文件存在但大小或完整性不符";
                            break;
                        }
                        skipped.Add(number);
                        paths.Add(item.Target);
                        continue;
                    }

                    if (imported.Count == 0) onStart?.Invoke();
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                    foreach (var sub in SidecarSubtitles(item.Source, rules))
                    {
                        var subTarget = Path.ChangeExtension(item.Target, null) + SubtitleSuffix(item.Source, sub);
                        if (File.Exists(subTarget)) continue;
                        File.Move(sub, subTarget);
                        paths.Add(subTarget);
                        onMove?.Invoke(subTarget);
                        if (task is not null) RecordManualImport(task, subTarget);
                    }
                    // 视频最后移动，若字幕移动中途失败，原视频仍在，可按原清单重试。
                    File.Move(item.Source, item.Target, overwrite: selection?.Conflict == true);
                    imported.Add(number);
                    paths.Add(item.Target);
                    onMove?.Invoke(item.Target);
                    if (task is not null) RecordManualImport(task, item.Target, item.Source);
                    onProgress?.Invoke(imported.Count);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    error = EpisodeBatch.Label([number]) + "归档失败，请检查目录权限、剩余空间及同名文件";
                    break;
                }
            }
            if (imported.Count > 0) _host.RequestRefresh();
            return new EpisodeArchiveResult(imported, skipped, paths, error);
        }
    }

    private void RecordManualImport(DownloadTask task, string path, string? source = null)
    {
        void Record(DownloadTask current)
        {
            if (!current.ArchivedPaths.Contains(path)) current.ArchivedPaths = [.. current.ArchivedPaths, path];
            if (source is not null && !current.ArchiveSources.Contains(source)) current.ArchiveSources.Add(source);
        }
        if (_tasks is null) Record(task);
        else _tasks.Update(list =>
        {
            var current = list.Tasks.FirstOrDefault(t => t.Id == task.Id);
            if (current is not null) Record(current);
            return 0;
        });
    }

    private bool Unchanged(string source, string target, ManualFile expected)
    {
        var file = new FileInfo(source);
        return file.Exists && file.LinkTarget is null && !MacThunderDownloader.IsWriting(file)
            && !_rules().Thunder.TempSuffixes.Any(s => File.Exists(source + s))
            && Describe(file, target, expected.Season, expected.Episode, null) == expected;
    }

    public bool IsIndexed(IReadOnlyList<string> paths)
    {
        var videos = paths.Where(_rules().IsVideo).ToList();
        return videos.Count > 0 && videos.All(_host.IsEpisodeIndexed);
    }
}
