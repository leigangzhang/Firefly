using FireFly.Core.Models;
using FireFly.Core.Sources;
using System.Text;

namespace FireFly.Core.Downloads;

/// <summary>按任务哈希保留原始种子。活动任务不受海报等缓存的淘汰策略影响。</summary>
internal sealed class TorrentCache(string dataDir)
{
    private readonly string _directory = Path.Combine(dataDir, "torrents");

    public IReadOnlyList<ReleaseFile> Read(string downloadDir, ref string? folder, string infoHash, out string? issue)
    {
        issue = null;
        var hash = InfoHash.Normalize(infoHash);
        if (hash is null) return [];

        var cached = Path.Combine(_directory, hash + ".torrent");
        var existing = TryRead(cached, hash);
        if (folder is null)
        {
            // 迅雷重建任务时可能给目录追加 "(1)"，但仍以原名称保存隐藏种子。
            if (!Directory.Exists(downloadDir)) return existing?.Files ?? [];
            var matches = Directory.EnumerateDirectories(downloadDir)
                .Where(candidate => new DirectoryInfo(candidate).LinkTarget is null)
                .SelectMany(candidate => Directory.EnumerateFiles(candidate, ".*.torrent"))
                .Select(path => (Path: path, Seed: TryRead(path, hash)))
                .Where(entry => entry.Seed is not null)
                .Take(2).ToArray();
            if (matches.Length > 1)
            {
                issue = "多个下载目录具有同一任务哈希，已保留下载文件";
                return [];
            }
            if (matches.Length == 1 && matches[0].Seed is { } imported)
            {
                folder = Path.GetDirectoryName(matches[0].Path);
                return existing?.Files ?? Save(cached, matches[0].Path, imported);
            }
            if (existing is null && File.Exists(cached)) issue = "本地种子缓存损坏，已保留下载文件";
            return existing?.Files ?? [];
        }
        if (existing is { } verified)
        {
            try
            {
                issue = RestoreMissingSeed(folder, cached, hash, verified.Bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issue = "无法恢复原始种子，请检查下载目录权限后重试";
            }
            return verified.Files;
        }

        if (File.Exists(cached)) issue = "本地种子缓存损坏，已保留下载文件";
        foreach (var path in Directory.EnumerateFiles(folder, "*.torrent"))
        {
            issue ??= "种子无法验证或与任务不匹配，已保留下载文件";
            if (TryRead(path, hash) is not { } source) continue;
            issue = null;
            return Save(cached, path, source);
        }

        return [];
    }

    private static string? RestoreMissingSeed(string folder, string cached, string hash, byte[] bytes)
    {
        var origin = cached + ".name";
        var seeds = Directory.EnumerateFiles(folder, "*.torrent").ToArray();
        if (!File.Exists(origin))
        {
            // 旧缓存只有原始字节，先从现存且哈希相符的种子补记文件名。
            var source = seeds.FirstOrDefault(path => TryRead(path, hash) is not null);
            if (source is null) return "找不到原始种子文件名，已保留下载文件";
            WriteAtomic(origin, Encoding.UTF8.GetBytes(Path.GetFileName(source)), overwrite: true);
            return null;
        }

        var record = new FileInfo(origin);
        if (record.LinkTarget is not null || record.Length > 1024) return "种子文件名异常，已保留下载文件";
        var name = File.ReadAllText(origin);
        if (name.Length > 255 || name != Path.GetFileName(name) || name.Contains('\\') || name.Any(char.IsControl)
            || !name.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
        {
            return "种子文件名异常，已保留下载文件";
        }

        var target = Path.Combine(folder, name);
        if (File.Exists(target))
        {
            return TryRead(target, hash) is not null ? null : "种子无法验证或与任务不匹配，已保留下载文件";
        }
        if (seeds.Length != 0 || new FileInfo(target).LinkTarget is not null)
        {
            return "种子归属不明确，已保留下载文件";
        }

        // 迅雷按原文件名读取种子。只在唯一任务目录补回缺失文件，不覆盖并发写入的种子。
        try
        {
            WriteAtomic(target, bytes, overwrite: false);
        }
        catch (IOException) when (File.Exists(target))
        {
            return TryRead(target, hash) is not null ? null : "种子无法验证或与任务不匹配，已保留下载文件";
        }
        return null;
    }

    private IReadOnlyList<ReleaseFile> Save(string cached, string path, (byte[] Bytes, IReadOnlyList<ReleaseFile> Files, string InfoHash) source)
    {
        Directory.CreateDirectory(_directory);
        WriteAtomic(cached + ".name", Encoding.UTF8.GetBytes(Path.GetFileName(path)), overwrite: true);
        WriteAtomic(cached, source.Bytes, overwrite: true);
        return source.Files;
    }

    private static void WriteAtomic(string target, byte[] bytes, bool overwrite)
    {
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, target, overwrite);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static (byte[] Bytes, IReadOnlyList<ReleaseFile> Files, string InfoHash)? TryRead(string path, string? hash)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null || file.Length > ThunderTaskFolder.MaxTorrentBytes) return null;
        try
        {
            using var stream = file.OpenRead();
            var bytes = new byte[checked((int)file.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) return null;
            var files = ThunderTaskFolder.ParseFiles(bytes, hash, out var infoHash);
            if (files.Count == 0 || files.Any(f => f.Size < 0 || f.Path.Split('/').Any(segment =>
                string.IsNullOrWhiteSpace(segment) || segment is "." or ".." || segment.Contains('\\'))))
            {
                return null;
            }

            return (bytes, files, infoHash);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or EndOfStreamException)
        {
            // 迅雷可能仍在写种子，下一轮重新读取。
            return null;
        }
    }
}
