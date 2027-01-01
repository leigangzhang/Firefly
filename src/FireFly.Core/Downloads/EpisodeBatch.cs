using FireFly.Core.Models;
using FireFly.Core.Parsing;
using FireFly.Core.Rules;

namespace FireFly.Core.Downloads;

internal static class EpisodeBatch
{
    // 发布名声明的范围独立于站点文件列表。不能用残缺的文件列表缩小整季或区间。
    public static DownloadProgress Check(DownloadTask task, IReadOnlyList<ReleaseFile> expected,
        DownloadProgress progress, RulesDocument rules)
    {
        var release = task.Release;
        var declared = ReleaseDisplay.Coverage(release with { Files = [] }, rules);
        var count = ReleaseDisplay.DeclaredSeasonCount(release.Name);
        var actual = expected.Select(file => Episode(file.Path, task.Query)).ToList();
        var targets = declared.Episodes;
        if (declared.FullSeason)
        {
            var coverage = ReleaseDisplay.Coverage(release with { Files = expected }, rules, task.Query.SeasonEpisodes);
            if (count is null && !coverage.FullSeason)
            {
                targets = coverage.Episodes;
            }
            else
            {
                count ??= task.Query.SeasonEpisodes;
                if (count is > 0 and <= 999) targets = Enumerable.Range(1, count.Value).ToList();
            }
        }

        if (targets.Count == 0 || actual.Any(n => n is null) || actual.Distinct().Count() != actual.Count)
        {
            return Wait(progress, "等待确认剧集范围、集号或文件归属");
        }

        var missing = targets.Except(actual.OfType<int>()).ToList();
        if (missing.Count > 0)
        {
            return Wait(progress, "文件清单缺少" + Label(missing), unknownTotal: true);
        }

        if (actual.Count != targets.Count)
        {
            return Wait(progress, "文件清单与目标集数不一致");
        }

        var completed = progress.CompletedFiles.Select(file => Episode(file, task.Query)).OfType<int>();
        var waiting = targets.Except(completed).ToList();
        return waiting.Count > 0
            ? progress with { Complete = false, Pending = "等待" + Label(waiting) + "下载完成，请检查缺失、临时文件或大小" }
            : progress;
    }

    public static int? Episode(string path, MediaQuery query)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var season = ReleaseParser.ParseSeason(name);
        var number = ReleaseParser.ParseEpisode(name);
        return (season is null || season == (query.Season ?? 1)) && number is > 0 ? number : null;
    }

    public static string Label(IEnumerable<int> episodes) =>
        "第" + string.Join("、", episodes.Select(n => n.ToString("00"))) + "集";

    private static DownloadProgress Wait(DownloadProgress progress, string reason, bool unknownTotal = false) =>
        progress with { Complete = false, BytesTotal = unknownTotal ? 0 : progress.BytesTotal, Pending = reason };
}
