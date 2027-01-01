using System.Text;
using System.Security.Cryptography;
using FireFly.Core.Models;

namespace FireFly.Core.Downloads;

/// <summary>
/// 迅雷（macOS）可用 ".{种子哈希}.js" 标记任务目录，磁力和直接导入的种子文件名可能不同。
/// 直接导入时哈希标记可能延迟出现，TorrentCache 会先核对种子本身。
/// </summary>
internal static class ThunderTaskFolder
{
    internal const int MaxTorrentBytes = 16 << 20;

    /// <summary>下载目录下第一层里带 ".{哈希}.js" 标记的文件夹；找不到返回 null。</summary>
    public static string? Find(string downloadDir, string infoHash, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrWhiteSpace(infoHash))
        {
            return null;
        }

        var marker = "." + infoHash.Trim() + ".js";
        try
        {
            var matches = Directory.EnumerateDirectories(downloadDir)
                .Where(d => new DirectoryInfo(d).LinkTarget is null)
                .Where(d => Directory.EnumerateFiles(d, ".*.js")
                    .Any(f => string.Equals(Path.GetFileName(f), marker, StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToArray();
            ambiguous = matches.Length > 1;
            return matches.Length == 1 ? matches[0] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>读任务文件夹里迅雷保存的种子，返回文件清单；没有种子或解析失败返回空。</summary>
    public static IReadOnlyList<ReleaseFile> ReadTorrentFiles(string folder)
    {
        try
        {
            var torrent = Directory.EnumerateFiles(folder, "*.torrent")
                .Select(p => new FileInfo(p))
                .Where(f => f.Length <= MaxTorrentBytes)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            return torrent is null ? Array.Empty<ReleaseFile>() : ParseFiles(File.ReadAllBytes(torrent.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return Array.Empty<ReleaseFile>();
        }
    }

    /// <summary>从种子的 info 字典里取文件清单：多文件种子读 files，单文件种子读 name + length。</summary>
    internal static IReadOnlyList<ReleaseFile> ParseFiles(byte[] data, string? expectedHash = null) =>
        ParseFiles(data, expectedHash, out _);

    internal static IReadOnlyList<ReleaseFile> ParseFiles(byte[] data, string? expectedHash, out string infoHash)
    {
        var pos = 0;
        var infoStart = 0;
        var infoEnd = 0;
        void RecordInfo(int start, int end)
        {
            infoStart = start;
            infoEnd = end;
        }

        if (Bencode.Read(data, ref pos, onInfo: RecordInfo) is not Dictionary<string, object> root
            || (expectedHash is not null && pos != data.Length)
            || !root.TryGetValue("info", out var infoObj) || infoObj is not Dictionary<string, object> info)
        {
            throw new FormatException("种子里没有 info");
        }

        // BT 的 InfoHash 对应原始 info 字典字节，重新编码会改变字节序列。
        infoHash = Convert.ToHexString(SHA1.HashData(data.AsSpan(infoStart, infoEnd - infoStart)));
        if (expectedHash is not null && !string.Equals(expectedHash, infoHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("种子与下载任务不匹配");
        }

        var name = Text(info, "name.utf-8") ?? Text(info, "name") ?? string.Empty;
        if (info.TryGetValue("files", out var filesObj) && filesObj is List<object> files)
        {
            return files.OfType<Dictionary<string, object>>()
                .Select(f => new ReleaseFile(
                    string.Join('/', new[] { name }.Concat(Segments(f, "path.utf-8") ?? Segments(f, "path") ?? new List<string>())),
                    f.TryGetValue("length", out var l) && l is long len ? len : 0))
                .ToList();
        }

        return info.TryGetValue("length", out var single) && single is long size
            ? new[] { new ReleaseFile(name, size) }
            : Array.Empty<ReleaseFile>();
    }

    private static string? Text(Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is byte[] b ? Encoding.UTF8.GetString(b) : null;

    private static List<string>? Segments(Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is List<object> list
            ? list.OfType<byte[]>().Select(b => Encoding.UTF8.GetString(b)).ToList()
            : null;

    /// <summary>最小的 bencode 读取：整数 → long，字符串 → byte[]，列表 → List，字典 → Dictionary（键按 UTF-8 解码）。</summary>
    private static class Bencode
    {
        private const int MaxDepth = 32;

        public static object Read(byte[] s, ref int i, int depth = 0, Action<int, int>? onInfo = null)
        {
            if (depth > MaxDepth || i >= s.Length)
            {
                throw new FormatException("种子格式不对");
            }

            switch ((char)s[i])
            {
                case 'i':
                {
                    var end = IndexOf(s, (byte)'e', i);
                    var value = long.Parse(Encoding.ASCII.GetString(s, i + 1, end - i - 1), System.Globalization.CultureInfo.InvariantCulture);
                    i = end + 1;
                    return value;
                }

                case 'l':
                {
                    i++;
                    var list = new List<object>();
                    while (i < s.Length && s[i] != 'e')
                    {
                        list.Add(Read(s, ref i, depth + 1));
                    }

                    i++;
                    return list;
                }

                case 'd':
                {
                    i++;
                    var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                    while (i < s.Length && s[i] != 'e')
                    {
                        var key = Encoding.UTF8.GetString((byte[])ReadBytes(s, ref i));
                        var start = i;
                        if (!dict.TryAdd(key, Read(s, ref i, depth + 1)))
                        {
                            throw new FormatException("种子存在重复字段");
                        }

                        if (depth == 0 && key == "info") onInfo?.Invoke(start, i);
                    }

                    i++;
                    return dict;
                }

                default:
                    return ReadBytes(s, ref i);
            }
        }

        private static object ReadBytes(byte[] s, ref int i)
        {
            var colon = IndexOf(s, (byte)':', i);
            var length = int.Parse(Encoding.ASCII.GetString(s, i, colon - i), System.Globalization.CultureInfo.InvariantCulture);
            if (length < 0 || length > s.Length - colon - 1)
            {
                throw new FormatException("种子格式不对");
            }

            var bytes = s.AsSpan(colon + 1, length).ToArray();
            i = colon + 1 + length;
            return bytes;
        }

        private static int IndexOf(byte[] s, byte b, int from)
        {
            var at = Array.IndexOf(s, b, from);
            return at < 0 ? throw new FormatException("种子格式不对") : at;
        }
    }
}
