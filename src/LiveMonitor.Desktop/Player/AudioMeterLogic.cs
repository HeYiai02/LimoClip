using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using LiveMonitor.Core.Enums;

namespace LiveMonitor.Desktop.Player;

/// <summary>
/// 音量表（mpv <c>astats</c> 命名管道）的纯逻辑：filter 字符串转义、RMS 电平解析、
/// dB → 0~1 映射与表针上升/下降平滑。与 mpv、Avalonia、计时器和文件 IO 无关，
/// 便于单测；文件读取与定时器仍留在 <see cref="MpvPlayerView"/> 中。
/// </summary>
internal static class AudioMeterLogic
{
    /// <summary>ffmpeg <c>ametadata=mode=print</c> 输出的 RMS 电平键。</summary>
    internal const string RmsKey = "lavfi.astats.Overall.RMS_level=";

    /// <summary>表针静音下限（dB）。低于该值显示为 0。</summary>
    internal const double MinimumDecibels = -60d;

    /// <summary>下降平滑系数（保留旧值比例）。</summary>
    internal const double FalloffFactor = 0.72d;

    /// <summary>下降平滑系数（靠近新值比例），与 <see cref="FalloffFactor"/> 之和为 1。</summary>
    internal const double FalloffRemainder = 0.28d;

    /// <summary>只读文件尾的最大字节数，避免长时间运行时把整个日志读进内存。</summary>
    internal const int MaxTailBytes = 8192;

    /// <summary>历史孤儿电平临时文件的清理阈值（超过 1 小时未修改）。</summary>
    internal static readonly TimeSpan StaleMeterFileAge = TimeSpan.FromHours(1);

    /// <summary>电平临时文件通配符（仅用于清理旧版本遗留孤儿文件）。</summary>
    internal const string MeterFilePattern = "meter-*.txt";

    /// <summary>纯内存采样滤镜：带 @meter 标签且只计算整体 RMS_level，不写磁盘、不计算每声道冗余统计量。</summary>
    internal const string InMemoryMeterFilter =
        "@meter:lavfi=[astats=metadata=1:reset=5:measure_perchannel=none:measure_overall=RMS_level]";

    /// <summary>mpv 直接读取整体 RMS dB 标量的属性路径。</summary>
    internal const string RmsMetadataPropertyPath = "af-metadata/meter/lavfi.astats.Overall.RMS_level";

    /// <summary>mpv 读取 @meter 滤镜完整元数据 JSON 的兜底属性路径。</summary>
    internal const string MeterMetadataPropertyPath = "af-metadata/meter";

    private const string RmsMetadataKey = "lavfi.astats.Overall.RMS_level";

    /// <summary>
    /// 从 mpv <c>af-metadata</c> 属性返回值（直接标量、JSON 键值对象）或旧版日志文本解析有限 RMS dB 值；
    /// 静音（<c>-inf</c>）、空对象或非法文本返回 <see langword="null"/>。
    /// </summary>
    internal static double? ParseRmsDecibels(string? metadataText)
    {
        if (string.IsNullOrWhiteSpace(metadataText))
        {
            return null;
        }

        if (FindLastRmsDecibels(metadataText) is { } fromLog)
        {
            return fromLog;
        }

        ReadOnlySpan<char> span = metadataText.AsSpan().Trim();
        var keyIndex = span.IndexOf(RmsMetadataKey.AsSpan(), StringComparison.Ordinal);
        if (keyIndex >= 0)
        {
            var afterKey = span[(keyIndex + RmsMetadataKey.Length)..];
            var colonIndex = afterKey.IndexOf(':');
            if (colonIndex < 0)
            {
                return null;
            }

            afterKey = afterKey[(colonIndex + 1)..].TrimStart();
            if (afterKey.Length > 0 && afterKey[0] == '"')
            {
                afterKey = afterKey[1..];
                var endQuote = afterKey.IndexOf('"');
                if (endQuote < 0)
                {
                    return null;
                }

                span = afterKey[..endQuote];
            }
            else
            {
                var endDelim = afterKey.IndexOfAny([',', '}', '\r', '\n']);
                span = (endDelim < 0 ? afterKey : afterKey[..endDelim]).Trim();
            }
        }
        else if (span.Length >= 2 && span[0] == '"' && span[^1] == '"')
        {
            span = span[1..^1].Trim();
        }

        if (double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out var decibels)
            && double.IsFinite(decibels))
        {
            return decibels;
        }

        return null;
    }

    /// <summary>当前周期是否应通过内存属性采样音频电平：仅在已挂滤镜、播放中且未暂停时采样。</summary>
    internal static bool ShouldSampleMeter(bool meterAttached, PlayerState state, bool paused)
        => meterAttached && state == PlayerState.Playing && !paused;

    /// <summary>
    /// 构造挂到 mpv <c>af</c> 上的 astats filter。ffmpeg 的 filter 参数以 ':' 分隔，
    /// Windows 盘符必须转义；实测 ffmpeg 需要两个反斜杠（<c>E\\:/...</c>），
    /// 单反斜杠会被它当成分隔符吃掉。
    /// </summary>
    internal static string BuildMeterFilter(string path)
    {
        var escaped = path.Replace('\\', '/').Replace(":", "\\\\:");
        const string filterKey = "lavfi.astats.Overall.RMS_level";
        return $"lavfi=[astats=metadata=1:reset=5,ametadata=mode=print:key={filterKey}:file={escaped}:direct=1]";
    }

    /// <summary>
    /// 从 astats 日志文本中取最后一次 <see cref="RmsKey"/> 的 dB 值。
    /// 找不到或无法解析（含 NaN/Infinity）时返回 <see langword="null"/>。
    /// </summary>
    internal static double? FindLastRmsDecibels(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var index = text.LastIndexOf(RmsKey, StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        var start = index + RmsKey.Length;
        var end = text.IndexOfAny(['\r', '\n'], start);
        var valueText = end < 0 ? text[start..] : text[start..end];
        if (double.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var decibels)
            && double.IsFinite(decibels))
        {
            return decibels;
        }

        return null;
    }

    /// <summary>
    /// RMS dB → 0~1 表针目标值：<see cref="MinimumDecibels"/> 及以下为 0，0 dB 及以上为 1；
    /// 非有限值按 0 处理。
    /// </summary>
    internal static double MapDecibelsToLevel(double decibels)
    {
        if (!double.IsFinite(decibels))
        {
            return 0d;
        }

        return Math.Clamp((decibels - MinimumDecibels) / -MinimumDecibels, 0d, 1d);
    }

    /// <summary>
    /// 表针平滑：上升立即跟随（真实电平表的 attack），下降按
    /// <see cref="FalloffFactor"/> / <see cref="FalloffRemainder"/> 指数回落。
    /// </summary>
    internal static double NextLevel(double currentLevel, double targetLevel)
    {
        return targetLevel >= currentLevel
            ? targetLevel
            : currentLevel * FalloffFactor + targetLevel * FalloffRemainder;
    }

    /// <summary>当前帧是否应读取音频电平临时文件：暂停或非播放态跳过读盘。</summary>
    internal static bool ShouldReadMeter(
        bool meterAttached,
        [NotNullWhen(true)] string? meterPath,
        PlayerState state,
        bool paused)
        => meterAttached && !string.IsNullOrEmpty(meterPath) && state == PlayerState.Playing && !paused;

    /// <summary>
    /// 清理目录中超过阈值未修改的历史孤儿 <c>meter-*.txt</c> 文件；
    /// 忽略正在被其他进程占用的文件，不抛出 IO 异常。
    /// </summary>
    internal static int CleanupStaleMeterFiles(string? directory, DateTimeOffset nowUtc, TimeSpan? maxAge = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return 0;
        }

        var threshold = maxAge ?? StaleMeterFileAge;
        var deleted = 0;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, MeterFilePattern);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return 0;
        }

        foreach (var path in files)
        {
            try
            {
                var lastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                if (nowUtc - lastWriteUtc < threshold)
                {
                    continue;
                }

                File.Delete(path);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // 其它实例仍在写入或句柄未释放时忽略。
            }
        }

        return deleted;
    }

    internal static void TryDeleteMeterFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }
}
