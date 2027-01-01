using System.Security.Cryptography;
using System.Text;
using FireFly.Core.Downloads;
using FireFly.Core.Models;
using FireFly.Core.Rules;
using Xunit;

namespace FireFly.Core.Tests;

public class TorrentCacheTests
{
    private const long Mb = 1024 * 1024;
    private const string Info = "d6:lengthi104857600e4:name10:S01E01.mkve";
    private static readonly byte[] Torrent = Encoding.ASCII.GetBytes("d4:info" + Info + "e");
    private static readonly string Hash = Convert.ToHexString(SHA1.HashData(Encoding.ASCII.GetBytes(Info)));

    [Theory]
    [InlineData("Sample")]
    [InlineData("Sample(1)")]
    public void FindsVerifiedSeedBeforeHashMarkerAndWaitsForFileMarkerToClear(string folder)
    {
        using var dir = new TempDir();
        var data = Path.Combine(dir.Path, "data");
        var downloads = Path.Combine(dir.Path, "dl");
        var marker = dir.File($"dl/{folder}/.S01E01.mkv.js", 1);
        dir.File($"dl/{folder}/S01E01.mkv", 100 * Mb);
        File.WriteAllBytes(Path.Combine(downloads, folder, ".Sample.torrent"), Torrent);
        var task = new DownloadTask { Release = new Release { InfoHash = Hash, Name = "Other title" } };
        var downloader = new MacThunderDownloader(() => downloads, RulesLoader.LoadDefault, dataDir: data);
        var writing = downloader.Probe(task);
        Assert.Equal(100 * Mb, writing.BytesTotal);
        Assert.Equal(100 * Mb, downloader.Probe(task).BytesDone);
        Assert.False(writing.Complete);
        Assert.Empty(writing.CompletedFiles);
        Assert.Equal(Torrent, File.ReadAllBytes(Path.Combine(data, "torrents", Hash + ".torrent")));
        File.Move(marker, Path.Combine(dir.Path, "finished"));
        dir.File($"dl/{folder}/." + Hash + ".js", 1);
        Assert.True(downloader.Probe(task).Complete);
    }

    [Fact]
    public void IgnoresOtherTasksSeedBeforeHashMarker()
    {
        using var dir = new TempDir();
        var data = Path.Combine(dir.Path, "data");
        var downloads = Path.Combine(dir.Path, "dl");
        dir.File("dl/Sample/.S01E01.mkv.js", 1);
        dir.File("dl/Sample/S01E01.mkv", 100 * Mb);
        File.WriteAllBytes(Path.Combine(downloads, "Sample", ".Sample.torrent"), Torrent);
        var task = new DownloadTask { Release = new Release { InfoHash = new string('A', 40), Name = "Other title" } };
        var downloader = new MacThunderDownloader(() => downloads, RulesLoader.LoadDefault, dataDir: data);
        var progress = downloader.Probe(task);
        Assert.Equal(0, progress.BytesTotal);
        Assert.False(progress.Complete);
        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public void CachesOriginalBytesAndReusesManifestAfterRestartAndSeedLoss()
    {
        using var dir = new TempDir();
        var data = Path.Combine(dir.Path, "data");
        var downloads = Path.Combine(dir.Path, "dl");
        var folder = Path.Combine(downloads, "Sample");
        dir.File("dl/Sample/." + Hash + ".js", 1);
        dir.File("dl/Sample/S01E01.mkv.xltd", 25 * Mb);
        var seed = Path.Combine(folder, ".magent_test.torrent");
        File.WriteAllBytes(seed, Torrent);
        var task = new DownloadTask { Release = new Release { InfoHash = Hash, Name = "Sample" } };
        MacThunderDownloader Create() => new(() => downloads, RulesLoader.LoadDefault, dataDir: data);
        var first = Create().Probe(task);
        Assert.Equal(100 * Mb, first.BytesTotal);
        Assert.Equal(25 * Mb, first.BytesDone);
        var cached = Assert.Single(Directory.GetFiles(data, "*.torrent", SearchOption.AllDirectories));
        Assert.Equal(Torrent, File.ReadAllBytes(cached));
        File.Move(seed, Path.Combine(dir.Path, "missing-seed"));
        var restarted = Create().Probe(task);
        Assert.Equal(first.BytesTotal, restarted.BytesTotal);
        Assert.Equal(first.BytesDone, restarted.BytesDone);
        Assert.False(restarted.Complete);
        Assert.Single(Directory.GetFiles(data, "*.torrent", SearchOption.AllDirectories));
        Assert.Equal(Torrent, File.ReadAllBytes(seed));
        var restored = File.GetLastWriteTimeUtc(seed);
        Create().Probe(task);
        Assert.Equal(restored, File.GetLastWriteTimeUtc(seed));
    }

    [Fact]
    public void DoesNotRestoreIntoAmbiguousFolderOrOverwriteAnExistingSeed()
    {
        using var dir = new TempDir();
        var downloads = Path.Combine(dir.Path, "dl");
        var seed = Path.Combine(downloads, "Sample", ".magent_test.torrent");
        dir.File("dl/Sample/." + Hash + ".js", 1);
        dir.File("dl/Sample/S01E01.mkv.xltd", 25 * Mb);
        File.WriteAllBytes(seed, Torrent);
        var task = new DownloadTask { Release = new Release { InfoHash = Hash, Name = "Sample" } };
        var downloader = new MacThunderDownloader(() => downloads, RulesLoader.LoadDefault, dataDir: Path.Combine(dir.Path, "data"));
        downloader.Probe(task);
        File.Move(seed, Path.Combine(dir.Path, "missing-seed"));
        dir.File("dl/Other/." + Hash + ".js", 1);
        var otherSeed = Path.Combine(downloads, "Other", ".Other.torrent");
        File.WriteAllBytes(otherSeed, Torrent);
        var ambiguous = downloader.Probe(task);
        Assert.False(ambiguous.Complete);
        Assert.Contains("多个", ambiguous.Message);
        Assert.Empty(ambiguous.CompletedFiles);
        Assert.False(File.Exists(seed));
        Assert.Equal(otherSeed, Assert.Single(Directory.GetFiles(downloads, "*.torrent", SearchOption.AllDirectories)));
        File.Move(Path.Combine(downloads, "Other", "." + Hash + ".js"), Path.Combine(dir.Path, "other-marker"));
        File.WriteAllBytes(seed, [1, 2, 3]);
        Assert.False(downloader.Probe(task).Complete);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(seed));
    }

    [Fact]
    public void RejectsMismatchedOrDamagedSeedAndPreservesPartialFiles()
    {
        using var dir = new TempDir();
        var data = Path.Combine(dir.Path, "data");
        var downloads = Path.Combine(dir.Path, "dl");
        dir.File("dl/Sample/." + Hash + ".js", 1);
        var partial = dir.File("dl/Sample/S01E01.mkv.xltd", 25 * Mb);
        var seed = Path.Combine(downloads, "Sample", ".magent_test.torrent");
        File.WriteAllBytes(seed, Encoding.ASCII.GetBytes("d4:info" + Info.Replace("01.mkv", "02.mkv") + "e"));
        var task = new DownloadTask { Release = new Release { InfoHash = Hash, Name = "Sample" } };
        var downloader = new MacThunderDownloader(() => downloads, RulesLoader.LoadDefault, dataDir: data);
        var mismatch = downloader.Probe(task);
        Assert.False(mismatch.Complete);
        Assert.Contains("不匹配", mismatch.Message);
        Assert.False(Directory.Exists(data));
        File.WriteAllBytes(seed, Torrent);
        downloader.Probe(task);
        var cached = Assert.Single(Directory.GetFiles(data, "*.torrent", SearchOption.AllDirectories));
        File.Move(seed, Path.Combine(dir.Path, "missing-seed"));
        File.WriteAllBytes(cached, [1, 2, 3]);
        var progress = downloader.Probe(task);
        Assert.False(progress.Complete);
        Assert.Equal(0, progress.BytesTotal);
        Assert.Contains("损坏", progress.Message);
        Assert.Equal(25 * Mb, new FileInfo(partial).Length);
    }
}
