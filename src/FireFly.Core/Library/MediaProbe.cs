using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace FireFly.Core.Library;

public static class MediaProbe
{
    private const int TimeoutMs = 90_000;

    // 读取整条视频流，检查视频包和容器错误。文件大小由下载清单另行核对。
    public static string? Check(string probePath, string file)
    {
        if (string.IsNullOrWhiteSpace(probePath)) return "未配置 ffprobe";
        var info = new ProcessStartInfo(probePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-v", "error", "-protocol_whitelist", "file", "-select_streams", "V:0",
            "-count_packets", "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", "-i", file })
        {
            info.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 ffprobe");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeoutMs))
            {
                process.Kill(entireProcessTree: true);
                return "媒体检查超时";
            }
            var readable = process.ExitCode == 0 && string.IsNullOrWhiteSpace(errors.GetAwaiter().GetResult())
                && long.TryParse(output.GetAwaiter().GetResult(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var packets)
                && packets > 0;
            return readable ? null : "视频不可读或文件截断";
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return "无法执行媒体检查，请检查 ffprobe";
        }
    }
}
