using FireFly.Core.Downloads;
using FireFly.Core.Library;
using FireFly.Core.Models;
using FireFly.Core.Rules;
using FireFly.Core.Storage;
using Xunit;

namespace FireFly.Core.Tests;

public sealed class ArchiveTests : IDisposable, IMediaHost
{
    private const long Size = 60 * 1024 * 1024;
    private readonly TempDir _dir = new();
    private readonly RulesDocument _rules = RulesLoader.LoadDefault();
    private readonly MediaQuery _query = new() { Kind = MediaKind.Series, Title = "Sample", Season = 1, SeasonEpisodes = 36 };
    private string Downloads => Path.Combine(_dir.Path, "dl");
    private string Tv => Path.Combine(_dir.Path, "tv");
    private int _refreshes;
    private bool _indexed = true;

    LibraryPaths IMediaHost.GetLibraryPaths() => new(null, Tv);
    void IMediaHost.RequestRefresh() => _refreshes++;
    string? IMediaHost.FindItemId(MediaQuery query) => null;
    bool IMediaHost.IsEpisodeIndexed(string path) => _indexed && File.Exists(path);
    public void Dispose() => _dir.Dispose();

    private DownloadTask Tick(string title, params int[] episodes) => TickWithCheck(null, title, episodes);

    private DownloadTask TickWithCheck(Func<string, string?>? check, string title, params int[] episodes)
    {
        var task = new DownloadTask
        {
            Query = _query,
            Release = new Release
            {
                Name = title,
                Files = episodes.Select(n => new ReleaseFile($"Sample/S01E{n:00}.mkv", Size)).ToList(),
            },
        };
        var store = new JsonStore<TaskList>(Path.Combine(_dir.Path, "tasks.json"));
        store.Update(list => { list.Tasks.Add(task); return 0; });
        var watcher = CreateWatcher(store, check);
        watcher.Tick();
        watcher.Tick();
        return task;
    }

    private DownloadWatcher CreateWatcher(JsonStore<TaskList> store, Func<string, string?>? check) =>
        new(store, new MacThunderDownloader(() => Downloads, () => _rules), new Archiver(this, () => _rules, check));

    [Fact]
    public void FailedSecondMoveRetainsProgressAndRetriesAfterRestart()
    {
        _dir.File("dl/Sample/S01E01.mkv", Size);
        var second = _dir.File("dl/Sample/S01E02.mkv", Size);
        var target = Path.Combine(Tv, "Sample", "Season 01", "Sample S01E02.mkv");
        Directory.CreateDirectory(target);
        var task = TickWithCheck(_ => null, "Sample.S01.第01-02集", 1, 2);
        Assert.Equal(TaskState.Stalled, task.State);
        Assert.Single(task.ArchivedPaths);
        Assert.True(File.Exists(second));
        Assert.Contains("02", task.Message);
        Directory.Move(target, Path.Combine(_dir.Path, "blocked"));
        var store = new JsonStore<TaskList>(Path.Combine(_dir.Path, "tasks.json"));
        var watcher = CreateWatcher(store, _ => null);
        _indexed = false;
        watcher.Tick();
        watcher.Tick();
        var retry = store.Read(list => list.Tasks.Single());
        Assert.Equal(TaskState.Archiving, retry.State);
        Assert.Equal(2, retry.ArchivedPaths.Count);
        Assert.False(File.Exists(second));
        _indexed = true;
        watcher.Tick();
        Assert.Equal(TaskState.Done, retry.State);
        Assert.Equal(2, _refreshes);
    }

    [Fact]
    public void BatchChangedDuringMediaCheckWaitsBeforeMovingAnyFiles()
    {
        var first = _dir.File("dl/Sample/S01E01.mkv", Size);
        _dir.File("dl/Sample/S01E02.mkv", Size);
        var task = TickWithCheck(file =>
        {
            if (file.EndsWith("02.mkv", StringComparison.Ordinal)) _dir.File("dl/Sample/.S01E01.mkv.js", 1);
            return null;
        }, "Sample.S01.第01-02集", 1, 2);
        Assert.True(File.Exists(first));
        Assert.Equal(TaskState.Stalled, task.State);
        Assert.Empty(task.ArchivedPaths);
        Assert.Equal(0, _refreshes);
    }

    [Fact]
    public void IncompleteRangeDoesNotArchiveEvenWhenEveryListedFileExists()
    {
        var first = _dir.File("dl/Sample/S01E01.mkv", Size);
        _dir.File("dl/Sample/S01E03.mkv", Size);
        var task = Tick("Sample.S01.第01-03集", 1, 3);
        Assert.True(File.Exists(first));
        Assert.Equal(0, _refreshes);
        Assert.Empty(task.ArchivedPaths);
        Assert.Contains("02", task.Message);
    }

    [Fact]
    public void UnreadableEpisodeBlocksWholeBatchBeforeMove()
    {
        var video = _dir.File("dl/Sample/S01E01.mkv", Size);
        var subtitle = _dir.File("dl/Sample/S01E01.srt", 1);
        _dir.File("dl/Sample/S01E02.mkv", Size);
        var task = Tick("Sample.S01.第01-02集", 1, 2);
        Assert.True(File.Exists(video));
        Assert.True(File.Exists(subtitle));
        Assert.Equal(0, _refreshes);
        Assert.Empty(task.ArchivedPaths);
        Assert.Contains("01", task.Message);
    }

    [Fact]
    public void ManualPartialDownloadMovesOnlyCompleteEpisodesAndTheirSubtitles()
    {
        var folder = "Sample.S01.第03-06集";
        var seed = Seed(folder, 3, 5, 6);
        var first = _dir.File($"dl/{folder}/S01E03.mkv", Size);
        var fifth = _dir.File($"dl/{folder}/S01E05.mkv", Size);
        var subtitle = _dir.File($"dl/{folder}/S01E05.chs.srt", 1);
        var seventh = _dir.File($"dl/{folder}/S01E07.srt", 1);
        var partial = _dir.File($"dl/{folder}/S01E06.mkv", Size);
        var writing = _dir.File($"dl/{folder}/.S01E06.mkv.js", 1);
        var archive = new Archiver(this, () => _rules, _ => null);
        var result = archive.ArchiveManual(_query, Downloads, null, []);
        Assert.Null(result.Error);
        Assert.Equal([3, 5], result.Imported);
        Assert.Equal([6], result.Waiting);
        Assert.True(File.Exists(seed) && File.Exists(partial) && File.Exists(seventh));
        Assert.False(File.Exists(first) || File.Exists(fifth) || File.Exists(subtitle));
        Assert.True(File.Exists(Path.Combine(Tv, "Sample", "Season 01", "Sample S01E05.chs.srt")));
        Assert.Equal(1, _refreshes);
        var repeated = archive.ArchiveManual(_query, Downloads, null, []);
        Assert.Empty(repeated.Imported);
        Assert.Equal([3, 5], repeated.Skipped);
        Assert.Equal(1, _refreshes);
        File.Move(writing, Path.Combine(_dir.Path, "finished"));
        var completed = archive.ArchiveManual(_query, Downloads, null, []);
        Assert.Equal([6], completed.Imported);
        Assert.Equal(2, _refreshes);
    }

    [Fact]
    public void ManualWholeSeasonImportsOnlySelectedCompleteEpisodes()
    {
        var folder = "Sample.S01.全36集";
        var seed = Seed(folder, Enumerable.Range(1, 36).ToArray());
        var first = _dir.File($"dl/{folder}/S01E01.mkv", Size);
        var second = _dir.File($"dl/{folder}/S01E02.mkv", Size);
        var third = _dir.File($"dl/{folder}/S01E03.mkv", Size);
        var subtitle = _dir.File($"dl/{folder}/S01E03.srt", 1);
        var archive = new Archiver(this, () => _rules, _ => null);
        var result = archive.ArchiveManual(_query, Downloads, [1, 3], []);
        Assert.Null(result.Error);
        Assert.Equal([1, 3], result.Imported);
        Assert.True(File.Exists(seed) && File.Exists(second));
        Assert.False(File.Exists(first) || File.Exists(third) || File.Exists(subtitle));
        Assert.Equal(1, _refreshes);
        var next = archive.ArchiveManual(_query, Downloads, [2], []);
        Assert.Equal([2], next.Imported);
        Assert.Equal(2, _refreshes);
    }

    [Fact]
    public void ManualFileSelectionAllowsPartialSeasonAndRechecksEachFileBeforeMoving()
    {
        var folder = "Sample.S01.全09集";
        var seed = Seed(folder, Enumerable.Range(1, 9).ToArray());
        var first = _dir.File($"dl/{folder}/S01E01.mkv", Size);
        var second = _dir.File($"dl/{folder}/S01E02.mkv", Size);
        var third = _dir.File($"dl/{folder}/S01E03.mkv", Size - 1);
        var marker = _dir.File($"dl/{folder}/.S01E02.mkv.js", 1);
        var archive = new Archiver(this, () => _rules, _ => null);
        var files = archive.ListManual(_query, Downloads, []).Files;
        Assert.Equal([1], files.Where(f => f.Error is null).Select(f => f.Episode));
        var moved = new List<int>();
        var blocked = archive.ArchiveSelected(_query, Downloads, [files[0].Id, files[1].Id], [], [], moved.Add);
        Assert.NotNull(blocked.Error);
        Assert.Empty(moved);
        Assert.True(File.Exists(first));
        var result = archive.ArchiveSelected(_query, Downloads, [files[0].Id], [], [], moved.Add);
        Assert.Null(result.Error);
        Assert.Equal([1], result.Imported);
        Assert.Equal([1], moved);
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(seed) && File.Exists(second) && File.Exists(third) && File.Exists(marker));
        File.Move(marker, Path.Combine(_dir.Path, "finished"));
        var remaining = archive.ListManual(_query, Downloads, []).Files;
        Assert.Equal([2], remaining.Where(f => f.Error is null).Select(f => f.Episode));
        Assert.Equal([2], archive.ArchiveSelected(_query, Downloads, [remaining[0].Id], [], [], moved.Add).Imported);
        Assert.Equal(2, _refreshes);
    }

    [Fact]
    public void ManualAmbiguousPackRequiresConfirmation()
    {
        var folder = "Sample.S01";
        Seed(folder, 3, 5, 6);
        var first = _dir.File($"dl/{folder}/S01E03.mkv", Size);
        var second = _dir.File($"dl/{folder}/S01E05.mkv", Size);
        var archive = new Archiver(this, () => _rules, _ => null);
        var result = archive.ArchiveManual(_query, Downloads, null, []);
        Assert.True(result.NeedsConfirmation);
        Assert.Equal(0, _refreshes);
        Assert.True(File.Exists(first));
        var confirmed = archive.ArchiveManual(_query, Downloads, [5], []);
        Assert.Equal([5], confirmed.Imported);
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(first));
    }

    [Fact]
    public void ManualListUsesOnlyDownloadSeasonsAndIgnoresUnrelatedStalledTask()
    {
        Seed("Sample.S01", 1, 2);
        _dir.File("dl/Sample.S01/S01E01.mkv", Size);
        _dir.File("dl/Sample.S01/S01E02.mkv", Size);
        Seed("Sample.S02", 1);
        _dir.File("dl/Sample.S03/S03E01.mkv", Size);
        _dir.File("dl/Other.S04/S04E01.mkv", Size);
        var archive = new Archiver(this, () => _rules, _ => null);
        var active = new DownloadTask { Query = _query, State = TaskState.Stalled, Release = new Release { Name = "Other" } };
        var list = archive.ListManual(_query, Downloads, [active]);
        Assert.Equal([1, 3], list.Files.Select(f => f.Season).Distinct());
        Assert.Equal(2, list.Files.Count(f => f.Error is null));
        Assert.NotNull(list.Files.Single(f => f.Season == 3).Error);
        Assert.Equal(0, _refreshes);
    }

    [Fact]
    public void DownloadingTaskMovesCompletedEpisodesAndContinuesAfterRestart()
    {
        var folder = "Sample.S01.全02集";
        var seed = Seed(folder, 1, 2);
        var hash = TorrentCache.TryRead(seed, null)!.Value.InfoHash;
        _dir.File($"dl/{folder}/.{hash}.js", 1);
        var source = _dir.File($"dl/{folder}/S01E01.mkv", Size);
        var subtitle = _dir.File($"dl/{folder}/S01E01.srt", 1);
        _dir.File($"dl/{folder}/S01E02.mkv", Size);
        var writing = _dir.File($"dl/{folder}/.S01E02.mkv.js", 1);
        var task = new DownloadTask
        {
            Query = _query, State = TaskState.Downloading,
            Release = new Release { Name = folder, InfoHash = hash },
        };
        var path = Path.Combine(_dir.Path, "tasks.json");
        var store = new JsonStore<TaskList>(path);
        store.Update(l => { l.Tasks.Add(task); return 0; });
        var archive = new Archiver(this, () => _rules, _ => null, store);
        var files = archive.ListManual(_query, Downloads, [task]).Files;
        Assert.Null(files[0].Error);
        Assert.NotNull(files[1].Error);
        var result = archive.ArchiveSelected(_query, Downloads, [files[0].Id], [], [task], _ => { });
        Assert.Null(result.Error);
        Assert.Equal([1], result.Imported);
        Assert.False(File.Exists(source) || File.Exists(subtitle));
        Assert.True(File.Exists(seed) && File.Exists(writing));
        Assert.True(result.Paths.All(File.Exists));
        Assert.Equal(TaskState.Downloading, task.State);
        Assert.Equal(2, archive.ListManual(_query, Downloads, [task]).Files.Single().Episode);
        Assert.NotNull(archive.ArchiveSelected(_query, Downloads, [files[0].Id], [], [task], _ => { }).Error);
        var restarted = new JsonStore<TaskList>(path);
        var resumed = restarted.Read(l => l.Tasks.Single());
        Assert.Equal(result.Paths, resumed.ArchivedPaths);
        var watcher = CreateWatcher(restarted, _ => null);
        watcher.Tick();
        Assert.Equal(TaskState.Downloading, resumed.State);
        File.Move(writing, Path.Combine(_dir.Path, "finished"));
        watcher.Tick();
        watcher.Tick();
        Assert.Equal(TaskState.Done, resumed.State);
        Assert.Equal(2 * Size, resumed.BytesDone);
        Assert.Equal(3, resumed.ArchivedPaths.Count);
        Assert.Equal(2, _refreshes);
    }

    [Fact]
    public void DownloadingTaskChecksMediaOnListingAndRechecksWritingBeforeImport()
    {
        var folder = "Sample.S01.全02集";
        var seed = Seed(folder, 1, 2);
        var first = _dir.File($"dl/{folder}/S01E01.mkv", Size);
        var second = _dir.File($"dl/{folder}/S01E02.mkv", Size);
        var task = new DownloadTask
        {
            Query = _query, State = TaskState.Downloading,
            Release = new Release { InfoHash = TorrentCache.TryRead(seed, null)!.Value.InfoHash },
        };
        var checkedFiles = new List<string>();
        var archive = new Archiver(this, () => _rules, file =>
        {
            checkedFiles.Add(file);
            return file == second ? "视频不可读" : null;
        });
        var files = archive.ListManual(_query, Downloads, [task]).Files;
        Assert.Equal([first, second], checkedFiles);
        Assert.Null(files[0].Error);
        Assert.Contains("视频不可读", files[1].Error);
        var ids = files.Select(f => f.Id).ToArray();
        Assert.Contains("视频不可读", archive.ArchiveSelected(_query, Downloads, ids, [], [task], _ => { }).Error);
        _dir.File($"dl/{folder}/.S01E01.mkv.js", 1);
        Assert.NotNull(archive.ArchiveSelected(_query, Downloads, [ids[0]], [], [task], _ => { }).Error);
        Assert.True(File.Exists(first) && File.Exists(second));
        Assert.Empty(task.ArchivedPaths);
        Assert.Equal(0, _refreshes);
    }

    [Fact]
    public void ListingChecksOnlyCompleteFilesAndSubmissionReusesUnchangedResult()
    {
        var folder = "Sample.S01.全03集";
        Seed(folder, 1, 2, 3);
        var first = _dir.File($"dl/{folder}/S01E01.mkv", Size);
        _dir.File($"dl/{folder}/S01E02.mkv", Size - 1);
        _dir.File($"dl/{folder}/S01E03.mkv", Size);
        _dir.File($"dl/{folder}/.S01E03.mkv.js", 1);
        var checkedFiles = new List<string>();
        var archive = new Archiver(this, () => _rules, file => { checkedFiles.Add(file); return null; });
        var files = archive.ListManual(_query, Downloads, []).Files;
        Assert.Equal([first], checkedFiles);
        Assert.Equal([1], files.Where(f => f.Error is null).Select(f => f.Episode));
        Assert.True(File.Exists(first));
        Assert.Equal(0, _refreshes);
        var result = archive.ArchiveSelected(_query, Downloads, [files[0].Id], [], [], _ => { });
        Assert.Equal([1], result.Imported);
        Assert.Equal([first], checkedFiles);
    }

    [Fact]
    public void ListingRejectsFilesThatChangeDuringMediaCheck()
    {
        Seed("Sample.S01", 1);
        _dir.File("dl/Sample.S01/S01E01.mkv", Size);
        var archive = new Archiver(this, () => _rules, _ =>
        {
            _dir.File("dl/Sample.S01/.S01E01.mkv.js", 1);
            return null;
        });
        Assert.NotNull(archive.ListManual(_query, Downloads, []).Files.Single().Error);
        Assert.Equal(0, _refreshes);
    }

    [Fact]
    public void ArchivingTaskBlocksOnlyItsOwnSeedWithoutMarker()
    {
        var seed = Seed("Sample.S01", 1);
        _dir.File("dl/Sample.S01/S01E01.mkv", Size);
        Seed("Sample.S01.第02集", 2);
        _dir.File("dl/Sample.S01.第02集/S01E02.mkv", Size);
        var task = new DownloadTask
        {
            Query = _query,
            State = TaskState.Archiving,
            Release = new Release { InfoHash = TorrentCache.TryRead(seed, null)!.Value.InfoHash },
        };
        var archive = new Archiver(this, () => _rules, _ => null);
        var list = archive.ListManual(_query, Downloads, [task]);
        Assert.NotNull(list.Files[0].Error);
        Assert.Null(list.Files[1].Error);
        Assert.NotNull(archive.ArchiveSelected(_query, Downloads, [list.Files[0].Id], [], [task], _ => { }).Error);
        Assert.Equal(0, _refreshes);
    }

    [Fact]
    public void ManualSelectionRequiresExactOverwriteConsentAndReportsOnlyMovedVideos()
    {
        Seed("Sample.S01", 1, 2, 3);
        var source = _dir.File("dl/Sample.S01/S01E01.mkv", Size);
        _dir.File("dl/Sample.S01/S01E01.srt", 1);
        var unselected = _dir.File("dl/Sample.S01/S01E02.mkv", Size);
        _dir.File("dl/Sample.S01/S01E03.mkv", Size);
        var target = _dir.File("tv/Sample/Season 01/Sample S01E01.mkv", 1);
        var archive = new Archiver(this, () => _rules, _ => null);
        var files = archive.ListManual(_query, Downloads, []).Files;
        Assert.True(files[0].Conflict);
        var ids = new[] { files[0].Id, files[2].Id };
        var moved = new List<int>();
        Assert.NotNull(archive.ArchiveSelected(_query, Downloads, ids, [], [], moved.Add).Error);
        Assert.True(File.Exists(source));
        Assert.Empty(moved);
        Assert.Equal(1, new FileInfo(target).Length);
        var result = archive.ArchiveSelected(_query, Downloads, ids, [ids[0]], [], moved.Add);
        Assert.Null(result.Error);
        Assert.Equal([1, 3], result.Imported);
        Assert.Equal([1, 2], moved);
        Assert.Equal(Size, new FileInfo(target).Length);
        Assert.True(File.Exists(unselected));
        Assert.False(File.Exists(source));
        Assert.Equal(1, _refreshes);
    }

    [Fact]
    public void ChangedTargetPreventsAllSelectedMoves()
    {
        Seed("Sample.S01", 1, 2);
        var source = _dir.File("dl/Sample.S01/S01E01.mkv", Size);
        _dir.File("dl/Sample.S01/S01E02.mkv", Size);
        var target = _dir.File("tv/Sample/Season 01/Sample S01E02.mkv", 1);
        var archive = new Archiver(this, () => _rules, _ => null);
        var files = archive.ListManual(_query, Downloads, []).Files;
        File.WriteAllText(target, "replaced");
        var result = archive.ArchiveSelected(_query, Downloads, files.Select(f => f.Id).ToArray(), [files[1].Id], [], _ => { });
        Assert.NotNull(result.Error);
        Assert.True(File.Exists(source));
        Assert.Equal("replaced", File.ReadAllText(target));
        Assert.Equal(0, _refreshes);
    }

    private string Seed(string folder, params int[] episodes)
    {
        var seed = _dir.File($"dl/{folder}/.test.torrent", 0);
        var files = string.Concat(episodes.Select(n => $"d6:lengthi{Size}e4:pathl10:S01E{n:00}.mkvee"));
        var length = System.Text.Encoding.UTF8.GetByteCount(folder);
        File.WriteAllText(seed, $"d4:infod5:filesl{files}e4:name{length}:{folder}ee");
        return seed;
    }

    [Fact]
    public void AutoArchiveCleansOnlyAfterIndexConfirmationEvenAcrossRestart()
    {
        _indexed = false;
        var source = _dir.File("dl/Sample/S01E01.mkv", Size);
        var releaseDir = Path.GetDirectoryName(source)!;
        var task = TickWithCheck(_ => null, "Sample.S01.第01集", 1);
        Assert.Equal(TaskState.Archiving, task.State);
        Assert.True(Directory.Exists(releaseDir));
        var restarted = new JsonStore<TaskList>(Path.Combine(_dir.Path, "tasks.json"));
        _indexed = true;
        CreateWatcher(restarted, _ => null).Tick();
        Assert.Equal(TaskState.Done, restarted.Read(list => list.Tasks.Single().State));
        Assert.False(Directory.Exists(releaseDir));
        Assert.True(Directory.Exists(Downloads));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutoArchiveBacksUpOwnedThunderMetadataButPreservesOtherFiles(bool extra)
    {
        var folder = "Sample.S01.全02集";
        var seed = Seed(folder, 1, 2);
        var hash = TorrentCache.TryRead(seed, null)!.Value.InfoHash;
        var marker = _dir.File($"dl/{folder}/.{hash}.js", 1);
        _dir.File($"dl/{folder}/S01E01.mkv", Size);
        _dir.File($"dl/{folder}/S01E02.mkv", Size);
        if (extra) _dir.File($"dl/{folder}/unselected.png", 1);
        var task = new DownloadTask { Query = _query, Release = new Release { Name = folder, InfoHash = hash } };
        var store = new JsonStore<TaskList>(Path.Combine(_dir.Path, "tasks.json"));
        store.Update(list => { list.Tasks.Add(task); return 0; });
        var backup = Path.Combine(_dir.Path, "backup");
        var archive = new Archiver(this, () => _rules, _ => null, store, backup);
        var watcher = new DownloadWatcher(store, new MacThunderDownloader(() => Downloads, () => _rules), archive);
        watcher.Tick();
        watcher.Tick();
        Assert.Equal(TaskState.Done, task.State);
        Assert.Equal(extra, Directory.Exists(Path.Combine(Downloads, folder)));
        Assert.Equal(extra, File.Exists(seed));
        Assert.Equal(extra, File.Exists(marker));
        if (!extra)
        {
            Assert.Single(Directory.EnumerateFiles(backup, "*.torrent", SearchOption.AllDirectories));
            Assert.Single(Directory.EnumerateFiles(backup, "*.js", SearchOption.AllDirectories));
        }
    }

    [Fact]
    public void CleanupPreservesUnselectedFilesAndSeed()
    {
        var seed = _dir.File("dl/Sample/.Sample.torrent", 1);
        var temp = _dir.File("dl/Sample/S01E06.mkv.xltd", 1);
        var archiver = new Archiver(this, () => _rules);
        archiver.CleanupSources([Path.Combine(Downloads, "Sample", "S01E03.mkv")], Downloads);
        Assert.True(File.Exists(seed));
        Assert.True(File.Exists(temp));
    }
}
